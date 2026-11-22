import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import typescript from 'typescript';
import { answers, menuRow, openClients, pickRow } from './tab-page.mjs';
import {
  bindLifted,
  compileTree,
  findSoleNode,
  parseSource,
  settle,
  server,
  translator,
  withBrowser
} from './transpile-module.mjs';

// Two things a user sees. The prefill game picker's Selected header: its count chip stays off at
// zero and reads the count above it, drawn from the header that ships. And on Management >
// Clients, in the built app (run `npm run build` first) with every API answer faked: a services
// pick another row already holds is refused, and the message saying why is on screen where the
// user is looking, in the Prefill traffic pane and in a client's pane, at 1440 and 390. The
// browser test runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is
// downloaded.

const clientsSave = await import(
  await compileTree('../src/components/features/management/sections/clientsSave.ts')
);
const prefillConstants = await import(
  await compileTree('../src/components/features/prefill/persistentPrefillConstants.ts')
);

const translate = translator('en');

// ---- The game picker's Selected header ----

const MODAL = 'src/components/features/prefill/GameSelectionModal.tsx';

/** The Selected pane's header as the picker draws it, for `selected` games of which none cached. */
const drawSelectedHeader = (selected) => {
  const sourceFile = parseSource(MODAL, typescript.ScriptKind.TSX);
  const header = findSoleNode(
    sourceFile,
    'the Selected pane header',
    (node) =>
      typescript.isJsxElement(node) &&
      node.openingElement.attributes.properties.some(
        (attribute) =>
          typescript.isJsxAttribute(attribute) &&
          attribute.name.getText(sourceFile) === 'className' &&
          attribute.initializer !== undefined &&
          typescript.isStringLiteral(attribute.initializer) &&
          attribute.initializer.text
            .split(/\s+/)
            .includes('game-selection-modal__pane-header--selected')
      )
  );
  // The chip as `ui/Badge.tsx` draws it: a span carrying its classes around the count.
  const Badge = ({ className, children }) =>
    React.createElement('span', { className: `themed-badge ${className ?? ''}` }, children);
  const draw = bindLifted(
    `() => (${header.getText(sourceFile)})`,
    {
      React,
      Badge,
      t: translate,
      selectedInLibrary: Array.from({ length: selected }, (_, index) => ({
        appId: String(index + 1),
        name: `Game ${index + 1}`
      })),
      cachedSelectedCount: 0
    },
    { jsx: typescript.JsxEmit.React }
  );
  return renderToStaticMarkup(draw());
};

/** The text of each count chip in `markup`. */
const chipsIn = (markup) =>
  [...markup.matchAll(/<span class="[^"]*\bbadge-count\b[^"]*">([^<]*)<\/span>/g)].map(
    (match) => match[1]
  );

test('the game picker draws no Selected count chip with nothing picked, and the count once games are', () => {
  const wrong = [];
  for (const selected of [0, 1, 3]) {
    const chips = chipsIn(drawSelectedHeader(selected));
    const expected = selected === 0 ? [] : [String(selected)];
    if (JSON.stringify(chips) !== JSON.stringify(expected)) {
      wrong.push(
        `with ${selected} games picked the Selected header draws ` +
          `${chips.length === 0 ? 'no chip' : `the chip "${chips.join('", "')}"`}`
      );
    }
  }
  assert.deepEqual(wrong, [], 'the Selected count chip of the game picker');
});

// ---- A refused services pick on Management > Clients ----

const DESK = 'uitest-desk';
const DESK_IP = '192.168.1.30';

// Enough rules that the pane scrolls: the first row holds Steam and Epic Games, the second Steam
// alone, so taking Epic Games off the first row asks for a set the second row holds.
const RULE_SETS = [
  [['Steam', 'Epic'], 'exclude'],
  [['Steam'], 'exclude'],
  [['Epic'], 'hide'],
  [['Xbox'], 'exclude'],
  [['BattleNet'], 'exclude'],
  [['Riot'], 'hide'],
  [[], 'exclude']
];

/** `answers` with the prefill rules above stored for `ip`, and the desk's address in the stats. */
const refusalAnswers = (ip) => {
  const base = answers();
  return {
    ...base,
    '/api/stats/exclusions': {
      ips: [],
      rules: RULE_SETS.map(([services, mode]) => ({ ip, mode, traffic: 'prefill', services })),
      unmeasuredPrefillPlatforms: [],
      prefillRunAddresses: [ip]
    },
    '/api/stats/clients': [
      {
        clientIp: DESK_IP,
        totalCacheHitBytes: 8 * 1024 ** 3,
        totalCacheMissBytes: 2 * 1024 ** 3,
        totalBytes: 10 * 1024 ** 3,
        cacheHitPercent: 80,
        totalDownloads: 12,
        lastActivityUtc: new Date(Date.now() - 3600 * 1000).toISOString(),
        isGrouped: false
      }
    ]
  };
};

/**
 * Runs in the page. Where the element holding exactly `text` sits against the window and every
 * scrolling box around it: `found` false when no such element is drawn, else the parts of its box
 * that fall outside what is on screen.
 */
const outOfView = (text) => {
  const document = globalThis.document;
  const holder = [...document.querySelectorAll('.split-view-detail *')].find(
    (element) => element.children.length === 0 && element.textContent.trim() === text
  );
  if (!holder) return { width: globalThis.innerWidth, found: false };
  const box = holder.getBoundingClientRect();
  const clips = [
    {
      name: 'the window',
      top: 0,
      bottom: globalThis.innerHeight,
      left: 0,
      right: globalThis.innerWidth
    }
  ];
  // The page itself scrolls in the window, so the window stands for the body and the root.
  for (
    let parent = holder.parentElement;
    parent && parent !== document.body;
    parent = parent.parentElement
  ) {
    const style = globalThis.getComputedStyle(parent);
    if (/(auto|scroll|hidden)/.test(`${style.overflowY}${style.overflowX}`)) {
      const clip = parent.getBoundingClientRect();
      clips.push({
        name: `${parent.tagName.toLowerCase()}.${[...parent.classList].slice(0, 2).join('.')}`,
        top: clip.top,
        bottom: clip.bottom,
        left: clip.left,
        right: clip.right
      });
    }
  }
  const outside = clips
    .filter(
      (clip) =>
        box.top < clip.top - 0.5 ||
        box.bottom > clip.bottom + 0.5 ||
        box.left < clip.left - 0.5 ||
        box.right > clip.right + 0.5
    )
    .map(
      (clip) =>
        `${clip.name} shows ${Math.round(clip.top)} to ${Math.round(clip.bottom)}, ` +
        `the message sits at ${Math.round(box.top)} to ${Math.round(box.bottom)}`
    );
  return { width: globalThis.innerWidth, found: true, outside };
};

test(
  'a refused services pick shows why on screen, in the Prefill traffic pane and a client pane, at 1440 and 390',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const epic = prefillConstants.PERSISTENT_PREFILL_SERVICES.find(
        (item) => item.service === 'Epic'
      );
      const message = translate('management.sections.clients.prefill.servicesTaken', {
        services: clientsSave.serviceNames(['Steam'], translate)
      });
      const panes = [
        { pane: translate('management.sections.clients.list.prefillTraffic'), ip: '' },
        { pane: DESK, ip: DESK_IP }
      ];
      const wrong = [];
      for (const width of [1440, 390]) {
        for (const { pane, ip } of panes) {
          const { context, page } = await openClients(browser, {
            width,
            language: 'en',
            stored: { 'management-active-section': 'clients' },
            route: server(refusalAnswers(ip))
          });
          try {
            await pickRow(page, translate, pane);
            // The client pane's All traffic row has no menu, so the first row with one is the
            // first prefill rule.
            const row = menuRow(page, 0);
            const trigger = row.locator('button.msd-trigger');
            await trigger.click();
            // The menu fades in. Clicking an option that is still moving makes Playwright retry
            // with a forced scroll that lifts the option under the phone's sticky header, where
            // the click lands on the header and closes the menu, so let it finish opening first.
            await page.evaluate(settle);
            await page
              .locator('.msd-dropdown .msd-option', {
                has: page.getByText(translate(epic.labelKey), { exact: true })
              })
              .click();
            await page.evaluate(settle);
            await trigger.click();
            await page.evaluate(settle);
            const measured = await page.evaluate(outOfView, message);
            assert.equal(measured.width, width, `the page opens ${width} wide`);
            if (!measured.found) {
              wrong.push(`${pane} at ${width}: the refused pick draws no "${message}"`);
            } else if (measured.outside.length > 0) {
              wrong.push(
                `${pane} at ${width}: "${message}" is off screen: ${measured.outside.join('; ')}`
              );
            }
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(wrong, [], 'where the refusal of a services pick is drawn');
    })
);
