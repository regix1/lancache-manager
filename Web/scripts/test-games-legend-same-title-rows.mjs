import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { pathToFileURL } from 'node:url';
import typescript from 'typescript';
import { parseSource, transpile } from './transpile-module.mjs';

// The dashboard Games tab lists one legend row per game. Two Xbox editions share the title "Halo", so two
// rows carry the same label. When the list reorders while the tab stays open (a detection refresh changes
// the sizes), the legend must show exactly the new rows, in order, with no row left over from the last
// draw. The shipped legend is drawn with React's production build in headless Chromium and redrawn with
// three orders of the same games. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded.

const LEGEND = 'src/components/features/dashboard/ServiceAnalyticsChart/ChartLegend.tsx';
const REACT_MODULES = {
  react: '../node_modules/react/cjs/react.production.js',
  scheduler: '../node_modules/scheduler/cjs/scheduler.production.js',
  'react-dom': '../node_modules/react-dom/cjs/react-dom.production.js',
  'react-dom/client': '../node_modules/react-dom/cjs/react-dom-client.production.js'
};

/** React's production build as one script that defines `window.React`, `window.ReactDOM` and `window.ReactDOMClient`. */
const reactScript = () =>
  [
    'var __modules = {}, __cache = {};',
    'function require(name) { if (__cache[name]) return __cache[name].exports;',
    '  var module = { exports: {} }; __cache[name] = module; __modules[name](module, module.exports); return module.exports; }',
    'var process = { env: { NODE_ENV: "production" } };',
    ...Object.entries(REACT_MODULES).map(
      ([name, path]) =>
        `__modules[${JSON.stringify(name)}] = function (module, exports) {\n${readFileSync(new URL(path, import.meta.url), 'utf8')}\n};`
    ),
    'window.React = require("react"); window.ReactDOM = require("react-dom"); window.ReactDOMClient = require("react-dom/client");'
  ].join('\n');

/** The shipped legend's code with its imports dropped, compiled to run with its imported names passed in. */
const legendCode = () => {
  const source = parseSource(LEGEND, typescript.ScriptKind.TSX);
  const body = source.statements
    .filter((node) => !typescript.isImportDeclaration(node) && !typescript.isExportAssignment(node))
    .map((node) => node.getText(source))
    .join('\n')
    .replace(/\bexport\s+/g, '');
  return transpile(body, typescript.ModuleKind.CommonJS, { jsx: typescript.JsxEmit.React });
};

/** One legend row as the Games tab builds it for a game of `bytes` out of `total`. */
const row = (label, bytes, total) => ({
  label,
  value: bytes,
  percentage: (bytes / total) * 100,
  valueLabel: `${bytes} B`,
  colorClassName: 'legend-color-game'
});

const ORDERS = [
  [
    ['Halo', 10],
    ['Forza', 8],
    ['Halo', 5],
    ['Gears', 3]
  ],
  [
    ['Gears', 30],
    ['Halo', 20],
    ['Forza', 8],
    ['Halo', 5]
  ],
  [
    ['Forza', 40],
    ['Gears', 30],
    ['Halo', 20],
    ['Halo', 9]
  ]
];

test(
  'the games legend shows exactly the new rows after two same-title games reorder',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
    const browser = await chromium.launch({ headless: true });
    try {
      const page = await browser.newPage();
      await page.setContent('<!doctype html><html><body><div id="root"></div></body></html>');
      await page.addScriptTag({ content: reactScript() });
      const draws = ORDERS.map((games) => {
        const total = games.reduce((sum, [, bytes]) => sum + bytes, 0);
        return games.map(([label, bytes]) => row(label, bytes, total));
      });
      const shown = await page.evaluate(
        ({ code, draws: lists }) => {
          const { React, ReactDOM, ReactDOMClient } = globalThis;
          const scrollbar = ({ children }) => React.createElement(React.Fragment, null, children);
          const Legend = new Function(
            'React',
            'CustomScrollbar',
            'formatBytes',
            'formatPercent',
            `${code}\nreturn ChartLegend;`
          )(
            React,
            scrollbar,
            (bytes) => `${bytes} B`,
            (percent) => `${Math.round(percent)}%`
          );
          const root = ReactDOMClient.createRoot(globalThis.document.getElementById('root'));
          return lists.map((items) => {
            ReactDOM.flushSync(() => root.render(React.createElement(Legend, { items })));
            return [...globalThis.document.querySelectorAll('.legend-item')].map(
              (item) =>
                `${item.querySelector('.legend-name').textContent} ${item.querySelector('.legend-bytes').textContent}`
            );
          });
        },
        { code: legendCode(), draws }
      );
      const wrong = draws.flatMap((items, index) => {
        const expected = items.map((item) => `${item.label} ${item.valueLabel}`);
        return JSON.stringify(shown[index]) === JSON.stringify(expected)
          ? []
          : [
              `draw ${index + 1}: expected [${expected.join(' | ')}], the legend shows [${shown[index].join(' | ')}]`
            ];
      });
      assert.deepEqual(wrong, [], `the games legend shows stale rows: ${wrong.join('; ')}`);
    } finally {
      await browser.close();
    }
  }
);
