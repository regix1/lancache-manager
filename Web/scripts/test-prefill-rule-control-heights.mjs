import assert from 'node:assert/strict';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { Info } from 'lucide-react';
import { builtStyles, compileTree, make, translator } from './transpile-module.mjs';

const clientsSave = await import(
  await compileTree('../src/components/features/management/sections/clientsSave.ts')
);

// Measures a client pane's All traffic rule row, as the shipped RuleRow renders it with the built
// stylesheet. Run after `npm run build`, with PLAYWRIGHT_PATH set to a playwright-core install
// whose Chromium is downloaded.

const translate = translator('en');
const noop = () => undefined;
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

const renderRuleRow = () => {
  const Tooltip = make('src/components/ui/Tooltip.tsx', 'Tooltip', {
    React,
    ...hooks,
    createPortal: noop,
    document: { documentElement: { getAttribute: () => null } },
    Info,
    useMediaQuery: () => false,
    APP_EVENTS: { TOOLTIPS_CHANGE: 'tooltips-change' },
    clampToViewport: (value) => value
  });
  const SegmentedControl = make('src/components/ui/SegmentedControl.tsx', 'SegmentedControl', {
    React,
    Tooltip
  });
  const RuleRow = make('src/components/features/management/sections/RuleRow.tsx', 'RuleRow', {
    React,
    ...hooks,
    ...clientsSave,
    PaneSettingRow: passthrough,
    SegmentedControl,
    Button: passthrough,
    CollapsibleRegion: passthrough
  });
  return renderToStaticMarkup(
    React.createElement(RuleRow, {
      title: translate('management.sections.clients.trafficAll'),
      mode: 'exclude',
      line: translate('management.sections.clients.effect.exclude'),
      addresses: [],
      onPickRow: noop
    })
  );
};

test(
  'a rule row draws its title, its mode control at the house height and its line in one field column',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const markup = renderRuleRow();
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
              `<body><div class="p-4">${markup}</div></body></html>`
          );
          const measured = await page.evaluate(() => {
            const row = globalThis.document.querySelector('.clients-exclusion-row');
            const box = (element) => element.getBoundingClientRect();
            const label = box(row.querySelector('.user-settings-field-label'));
            const segments = [...row.querySelectorAll('[role="radiogroup"]')].map(box);
            const line = [...row.children].find((child) => child.matches('p'));
            return {
              width: globalThis.innerWidth,
              rowLeft: box(row).left,
              rowWidth: box(row).width,
              rootFont: parseFloat(
                globalThis.getComputedStyle(globalThis.document.documentElement).fontSize
              ),
              labelLeft: label.left,
              labelBottom: label.bottom,
              lineTop: line ? box(line).top : null,
              segments: segments.map((segment) => ({
                height: segment.height,
                top: segment.top,
                bottom: segment.bottom,
                left: segment.left,
                width: segment.width
              }))
            };
          });
          await page.close();

          const where = `${viewport.width}x${viewport.height} at scale ${deviceScaleFactor}`;
          assert.equal(measured.width, viewport.width, `viewport width at ${where}`);
          assert.equal(measured.segments.length, 1, `the row draws one mode control at ${where}`);
          const [segment] = measured.segments;
          assert.ok(
            segment.height >= 40 - 0.5,
            `at ${where} the mode control is ${segment.height}px tall, under the 40px field height`
          );
          // One field column: the nickname box's 28rem, or the row's width when that is narrower.
          const column = Math.min(28 * measured.rootFont, measured.rowWidth);
          assert.ok(
            Math.abs(segment.left - measured.rowLeft) < 0.5 &&
              Math.abs(measured.labelLeft - measured.rowLeft) < 0.5 &&
              Math.abs(segment.width - column) < 0.5,
            `at ${where} the title and the mode control do not share one field column`
          );
          assert.ok(
            segment.top - measured.labelBottom >= 0 && segment.top - measured.labelBottom <= 8.5,
            `at ${where} the title is not directly above the mode control`
          );
          assert.ok(
            measured.lineTop !== null &&
              measured.lineTop - segment.bottom >= 0 &&
              measured.lineTop - segment.bottom <= 8.5,
            `at ${where} the mode's line is not directly under the mode control`
          );
        }
      }
    } finally {
      await browser.close();
    }
  }
);
