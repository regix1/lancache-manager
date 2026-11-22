import assert from 'node:assert/strict';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import ts from 'typescript';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import {
  bindLifted,
  builtStyles,
  collectNodes,
  compileTree,
  make,
  parseSource,
  translator
} from './transpile-module.mjs';

const clientsSave = await import(
  await compileTree('../src/components/features/management/sections/clientsSave.ts')
);

// Measures the rule row that holds a prefill rule for any address, as the shipped RuleRow
// renders it with the built stylesheet. Run after `npm run build`, with PLAYWRIGHT_PATH set
// to a playwright-core install whose Chromium is downloaded.

const singular = translator('en');
// i18next reads `key_one`/`key_other` when a `count` is passed and the bare key is absent.
const translate = (key, vars = {}) => {
  if (typeof vars.count !== 'number') return singular(key, vars);
  try {
    return singular(key, vars);
  } catch {
    return singular(`${key}_${vars.count === 1 ? 'one' : 'other'}`, vars);
  }
};
const noop = () => undefined;
const icon = ({ className, size }) =>
  React.createElement('svg', {
    className,
    width: size ?? 16,
    height: size ?? 16,
    'aria-hidden': true
  });
const passthrough = ({ children }) => React.createElement(React.Fragment, null, children);

const hooks = {
  useState: React.useState,
  useRef: React.useRef,
  useCallback: React.useCallback,
  useEffect: React.useEffect,
  useLayoutEffect: React.useLayoutEffect,
  useMemo: React.useMemo,
  memo: React.memo,
  useTranslation: () => ({ t: translate })
};

const renderPrefillRuleRow = (picked = []) => {
  const Tooltip = make('src/components/ui/Tooltip.tsx', 'Tooltip', {
    React,
    ...hooks,
    createPortal: noop,
    document: { documentElement: { getAttribute: () => null } },
    Info: icon,
    useMediaQuery: () => false,
    APP_EVENTS: { TOOLTIPS_CHANGE: 'tooltips-change' },
    clampToViewport: (value) => value
  });
  const LoadingSpinner = make('src/components/common/LoadingSpinner.tsx', 'LoadingSpinner', {
    React,
    Loader2: icon
  });
  const Button = make('src/components/ui/Button.tsx', 'Button', {
    React,
    LoadingSpinner,
    useOptionalDirectoryPermissionsContext: () => null
  });
  const SegmentedControl = make('src/components/ui/SegmentedControl.tsx', 'SegmentedControl', {
    React,
    Tooltip
  });
  const MultiSelectDropdown = make(
    'src/components/ui/MultiSelectDropdown.tsx',
    'MultiSelectDropdown',
    {
      React,
      ...hooks,
      noAutofill: {},
      createPortal: noop,
      ChevronDown: icon,
      Check: icon,
      CustomScrollbar: passthrough,
      Tooltip,
      useAnchoredPanel: () => ({ present: false, closing: false, position: {} }),
      clampToViewport: (value) => value,
      MENU_GUTTER_PX: 8
    }
  );
  const constants = parseSource('src/components/features/prefill/persistentPrefillConstants.ts');
  const services = collectNodes(
    constants,
    (node) =>
      ts.isVariableDeclaration(node) &&
      node.name.getText(constants) === 'PERSISTENT_PREFILL_SERVICES'
  )[0];
  assert.ok(services, 'PERSISTENT_PREFILL_SERVICES is declared');
  const PERSISTENT_PREFILL_SERVICES = bindLifted(
    `() => (${services.initializer.getText(constants)})`,
    {}
  )();

  const PaneSettingRow = make('src/components/common/PaneSettingRow.tsx', 'PaneSettingRow', {
    React
  });
  // The shipped row menu, so its trigger takes the size the row asks for; the menu panel is not
  // under test, so ActionMenu draws only its trigger.
  const RowActionsMenu = make('src/components/ui/RowActionsMenu.tsx', 'RowActionsMenu', {
    React,
    useTranslation: hooks.useTranslation,
    Button,
    ActionMenu: ({ trigger }) => trigger,
    MoreHorizontal: icon
  });

  // The row the Prefill traffic pane and every client pane draw for one prefill rule kind.
  const RuleRow = make('src/components/features/management/sections/RuleRow.tsx', 'RuleRow', {
    React,
    ...hooks,
    ...clientsSave,
    PERSISTENT_PREFILL_SERVICES,
    PaneSettingRow,
    MultiSelectDropdown,
    SegmentedControl,
    Button,
    CollapsibleRegion: passthrough,
    Tooltip,
    RowActionsMenu,
    ActionMenuItem: passthrough,
    ActionMenuDangerItem: passthrough,
    Trash2: icon,
    Undo2: icon
  });
  return renderToStaticMarkup(
    React.createElement(RuleRow, {
      title: clientsSave.serviceNames(picked, translate),
      kind: { traffic: 'prefill', services: picked },
      mode: 'exclude',
      line: translate('management.sections.clients.effect.exclude'),
      removed: false,
      addresses: [],
      onPickRow: noop,
      onServices: noop,
      onRemove: noop,
      onUndoRemove: noop
    })
  );
};

// The services trigger as the row draws it: the count chip and the text beside it.
const servicesTrigger = (picked) => {
  const markup = renderPrefillRuleRow(picked);
  const trigger = markup.match(/<button[^>]*class="msd-trigger[\s\S]*?<\/button>/);
  assert.ok(trigger, `the services trigger renders for ${picked.length} picks`);
  return {
    chip: trigger[0].match(/badge-count[^>]*>([^<]*)</)?.[1] ?? null,
    text: trigger[0].match(/<span class="block truncate">([^<]*)</)?.[1] ?? null
  };
};

test('the services trigger shows the pick count once, in its chip, for 0, 1, 2, 3 and all picks', () => {
  const name = (service) => translate(`errors.prefill.serviceNames.${service}`);
  const all = ['Steam', 'Epic', 'Xbox', 'BattleNet', 'Riot'];
  // The rule's title names the services, so the trigger names the field at every count.
  const field = translate('management.sections.clients.servicesLabel');
  const cases = [
    { picked: [], chip: null, text: field },
    { picked: ['Steam'], chip: '1', text: field },
    { picked: ['Steam', 'Epic'], chip: '2', text: field },
    { picked: ['Steam', 'Epic', 'Riot'], chip: '3', text: field },
    { picked: all, chip: '5', text: field }
  ];
  for (const { picked, chip, text } of cases) {
    const title = clientsSave.serviceNames(picked, translate);
    for (const service of picked) {
      assert.ok(
        title.includes(name(service)),
        `the title for ${picked.length} picks names ${service}`
      );
    }
    if (picked.length > 0) {
      assert.notEqual(
        title,
        translate('management.sections.clients.allServices'),
        `a rule limited to ${picked.length} services is never titled All services`
      );
    }
    const shown = servicesTrigger(picked);
    assert.equal(shown.chip, chip, `the count chip for ${picked.length} picks`);
    assert.equal(shown.text, text, `the trigger text for ${picked.length} picks`);
    assert.doesNotMatch(
      shown.text,
      /\d/,
      `the trigger text for ${picked.length} picks has no number`
    );
    if (picked.length > 0 && picked.length < all.length) {
      assert.notEqual(
        shown.text,
        translate('management.sections.clients.allServices'),
        `a rule limited to ${picked.length} services never reads All services`
      );
    }
  }
});

test(
  'a prefill rule row draws its menu on the title line and its mode control, line and services picker in one column at one height',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const markup = renderPrefillRuleRow();
    const styles = builtStyles();
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({ headless: true });
    try {
      for (const viewport of [
        { width: 1280, height: 800 },
        { width: 390, height: 844 }
      ]) {
        for (const deviceScaleFactor of [1, 1.1]) {
          const page = await browser.newPage({ viewport, deviceScaleFactor });
          await page.route('**/*', (route) => route.abort());
          await page.setContent(
            `<!doctype html><html lang="en"><head><style>${styles}</style></head>` +
              `<body><div class="clients-traffic-rows divided-list">${markup}</div></body></html>`
          );
          const measured = await page.evaluate((placeholder) => {
            const row = globalThis.document.querySelector('.clients-exclusion-row');
            const dropdown = [...row.querySelectorAll('button.msd-trigger')].find((button) =>
              button.textContent.includes(placeholder)
            );
            const label = row.querySelector('.user-settings-field-label');
            // The size of the words a control shows, not of the box around them.
            const textSize = (element) => {
              const walker = globalThis.document.createTreeWalker(element, 4);
              while (walker.nextNode()) {
                if (walker.currentNode.textContent.trim()) {
                  return globalThis.getComputedStyle(walker.currentNode.parentElement).fontSize;
                }
              }
              return null;
            };
            const box = (element) => element.getBoundingClientRect();
            const segments = [...row.querySelectorAll('[role="radiogroup"]')];
            const menu = row.querySelector('.btn-icon-square');
            const line = [...row.children].find((child) => child.matches('p'));
            return {
              width: globalThis.innerWidth,
              dropdown: dropdown ? box(dropdown).height : null,
              dropdownTop: dropdown ? box(dropdown).top : null,
              dropdownText: dropdown ? textSize(dropdown) : null,
              dropdownLeft: dropdown ? box(dropdown).left : null,
              dropdownRight: dropdown ? box(dropdown).right : null,
              labelTop: box(label).top,
              labelBottom: box(label).bottom,
              menu: menu
                ? {
                    top: box(menu).top,
                    bottom: box(menu).bottom,
                    height: box(menu).height,
                    right: box(menu).right
                  }
                : null,
              lineTop: line ? box(line).top : null,
              segments: segments.map((segment) => ({
                height: box(segment).height,
                top: box(segment).top,
                bottom: box(segment).bottom,
                left: box(segment).left,
                right: box(segment).right,
                text: textSize(segment)
              }))
            };
          }, translate('management.sections.clients.servicesLabel'));
          await page.close();

          const where = `${viewport.width}x${viewport.height} at scale ${deviceScaleFactor}`;
          assert.equal(measured.width, viewport.width, `viewport width at ${where}`);
          assert.notEqual(measured.dropdown, null, `the services dropdown renders at ${where}`);
          assert.equal(measured.segments.length, 1, `the row draws one mode control at ${where}`);
          const [segment] = measured.segments;
          assert.ok(
            Math.abs(measured.dropdown - segment.height) < 0.5,
            `at ${where} the services dropdown is ${measured.dropdown}px tall but the ` +
              `mode control is ${segment.height}px tall`
          );
          assert.equal(
            measured.dropdownText,
            segment.text,
            `at ${where} the dropdown and the mode control show different text sizes`
          );
          assert.ok(
            measured.dropdownTop >= measured.labelBottom && measured.dropdownTop >= segment.bottom,
            `at ${where} the services picker is not on its own line under the row label`
          );
          // One height, one width, the menu on the title line, the mode's line under it.
          assert.notEqual(measured.menu, null, `the row menu renders at ${where}`);
          assert.ok(
            Math.abs(measured.menu.height - segment.height) < 0.5,
            `at ${where} the row menu is ${measured.menu.height}px tall but the mode control is ` +
              `${segment.height}px tall`
          );
          assert.ok(
            Math.abs(measured.dropdownLeft - segment.left) < 0.5 &&
              Math.abs(measured.dropdownRight - segment.right) < 0.5 &&
              Math.abs(measured.menu.right - segment.right) < 0.5,
            `at ${where} the mode control, the services picker and the menu do not share one ` +
              'field column'
          );
          assert.ok(
            measured.menu.top < measured.labelBottom &&
              measured.menu.bottom > measured.labelTop &&
              measured.menu.bottom <= segment.top,
            `at ${where} the row menu is not on the title line above the mode control`
          );
          assert.ok(
            measured.lineTop - segment.bottom >= 0 &&
              measured.lineTop - segment.bottom <= 8.5 &&
              measured.lineTop < measured.dropdownTop,
            `at ${where} the mode's line is not directly under the mode control`
          );
        }
      }
    } finally {
      await browser.close();
    }
  }
);
