import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { Lock, Unlock } from 'lucide-react';
import { renderToStaticMarkup } from 'react-dom/server';
import { LoadingSpinner } from './markup-shape.mjs';
import {
  builtAppOrigin,
  builtStyles,
  make,
  server,
  translator,
  withBrowser
} from './transpile-module.mjs';

// Two switches of one size line up when they sit in one column: the Off/On switch of a settings
// row and the Public/Secured switch of metrics access draw one track width, in English and in
// Chinese, at the small and at the medium size, with every label inside its half. The shipped
// switch is drawn with the shipped options into a page holding the built app's stylesheets and
// fonts, at 1440 and 390 px. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded, against the built app (run `npm run build` first).

const passthrough = ({ children }) => React.createElement(React.Fragment, null, children);
const ToggleSwitch = make('src/components/ui/ToggleSwitch.tsx', 'ToggleSwitch', {
  React,
  LoadingSpinner,
  Tooltip: passthrough
});

/** The option pairs drawn at both sizes: the settings rows' Off/On and metrics access. */
const pairs = (translate) => ({
  'Off/On': [
    { value: 'off', label: translate('common.off') },
    { value: 'on', label: translate('common.on'), activeColor: 'success' }
  ],
  'Public/Secured': [
    {
      value: 'public',
      label: translate('management.grafana.publicOption'),
      icon: React.createElement(Unlock),
      activeColor: 'default'
    },
    {
      value: 'secured',
      label: translate('management.grafana.securedOption'),
      icon: React.createElement(Lock),
      activeColor: 'success'
    }
  ]
});

const SIZES = ['sm', 'md'];
const LANGUAGES = ['en', 'zh'];

/** One switch per size, language and pair, each in its own block so none is squeezed by another. */
const markup = () =>
  LANGUAGES.flatMap((language) =>
    Object.entries(pairs(translator(language))).flatMap(([pair, options]) =>
      SIZES.map(
        (size) =>
          `<div data-switch="${size} ${language} ${pair}">${renderToStaticMarkup(
            React.createElement(ToggleSwitch, {
              options,
              value: options[0].value,
              onChange: () => undefined,
              size
            })
          )}</div>`
      )
    )
  ).join('\n');

/** Runs in the page: each switch's track width and whether a label runs past its half. */
const measureSwitches = () =>
  [...globalThis.document.querySelectorAll('[data-switch]')].map((block) => {
    const button = block.querySelector('button');
    const track = button.getBoundingClientRect();
    const halves = [...button.children].map((half) => half.getBoundingClientRect());
    return {
      name: block.dataset.switch,
      width: track.width,
      spills:
        halves.some((half) => half.left < track.left - 0.5 || half.right > track.right + 0.5) ||
        [...button.children].some((half) => half.scrollWidth > half.clientWidth + 0.5)
    };
  });

test(
  'Off/On and Public/Secured switches of one size draw one width in English and Chinese',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      // `lang="en"` as the app's index.html has in every language, so Chinese labels fall back to
      // the same font the app draws them in.
      const page = `<!doctype html><html lang="en"><head><meta charset="utf-8"><style>${builtStyles()}</style></head><body>${markup()}</body></html>`;
      const serve = server({});
      const wrong = [];
      for (const width of [1440, 390]) {
        const context = await browser.newContext({ viewport: { width, height: 900 } });
        const tab = await context.newPage();
        await tab.route('**/*', (route) =>
          new URL(route.request().url()).pathname === '/switches'
            ? route.fulfill({ body: page, contentType: 'text/html' })
            : serve(route)
        );
        await tab.goto(`${builtAppOrigin}/switches`);
        await tab.evaluate(() => globalThis.document.fonts.ready);
        assert.equal(await tab.evaluate(() => globalThis.innerWidth), width, 'viewport width');
        const switches = await tab.evaluate(measureSwitches);
        await context.close();
        assert.equal(switches.length, SIZES.length * LANGUAGES.length * 2, 'every switch drew');
        for (const size of SIZES) {
          const ofSize = switches.filter((drawn) => drawn.name.startsWith(`${size} `));
          const widths = [...new Set(ofSize.map((drawn) => drawn.width.toFixed(2)))];
          if (widths.length > 1)
            wrong.push(
              `at ${width} px the ${size} switches are ${ofSize
                .map((drawn) => `${drawn.name.slice(size.length + 1)} ${drawn.width.toFixed(2)} px`)
                .join(', ')}`
            );
          for (const drawn of ofSize.filter((each) => each.spills))
            wrong.push(`at ${width} px the ${drawn.name} switch has a label past its track`);
        }
      }
      assert.deepEqual(wrong, [], wrong.join('; '));
    })
);
