import { pathToFileURL } from 'node:url';
import { HELD_PROP, ROW } from './live-refetch-harness.mjs';

/**
 * Loaded with `--import` before a browser test: every page that test opens loses the dashboard's
 * held height. An `!important` rule beats the inline property `useHeldHeight` writes on the
 * analytics row, so the row sizes as if the hook were gone. A test of that hook must then fail.
 * It wraps the same Chromium object `transpile-module.mjs` `withBrowser` imports.
 */

const { chromium } = await import(pathToFileURL(process.env.PLAYWRIGHT_PATH).href);
const launch = chromium.launch.bind(chromium);

chromium.launch = async (options) => {
  const browser = await launch(options);
  const newContext = browser.newContext.bind(browser);
  browser.newContext = async (contextOptions) => {
    const context = await newContext(contextOptions);
    await context.addInitScript((rule) => {
      // The script runs before the page's document has its root element.
      globalThis.document.addEventListener('DOMContentLoaded', () => {
        const style = globalThis.document.createElement('style');
        style.textContent = rule;
        globalThis.document.head.appendChild(style);
      });
    }, `${ROW} { ${HELD_PROP}: initial !important; }`);
    return context;
  };
  return browser;
};
