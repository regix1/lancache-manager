import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { LoadingSpinner } from './markup-shape.mjs';
import { make, withBrowser } from './transpile-module.mjs';

/**
 * A keyboard user who presses a button that then shows it is busy (a Retry, a Save) stays on that
 * button: focus does not fall to the page, so the next Tab or Enter starts from the button and a
 * screen reader does not lose its place.
 *
 * The shipped button is drawn at rest and while loading, and a browser holds the rest markup with
 * the button focused, then takes the loading markup's attributes and content onto the same element,
 * as a redraw does. Runs only with PLAYWRIGHT_PATH set to a playwright-core entry.
 */

const Button = make('src/components/ui/Button.tsx', 'Button', {
  React,
  LoadingSpinner,
  useOptionalDirectoryPermissionsContext: () => null
});

const markup = (loading) =>
  renderToStaticMarkup(
    React.createElement(Button, { id: 'retry', loading, onClick: () => undefined }, 'Retry')
  );

const focusedElement = () =>
  `${globalThis.document.activeElement.tagName.toLowerCase()}#${globalThis.document.activeElement.id}`;

const redrawBusy = (busy) => {
  const shown = globalThis.document.getElementById('retry');
  const holder = globalThis.document.createElement('template');
  holder.innerHTML = busy;
  const next = holder.content.firstElementChild;
  for (const name of shown.getAttributeNames())
    if (!next.hasAttribute(name)) shown.removeAttribute(name);
  for (const name of next.getAttributeNames()) shown.setAttribute(name, next.getAttribute(name));
  shown.innerHTML = next.innerHTML;
};

// Focus moves off a disabled element when the page next draws, not inside the attribute change.
const nextFrame = () => new Promise((resolve) => globalThis.requestAnimationFrame(() => resolve()));

test(
  'a focused button that turns busy keeps keyboard focus',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const page = await browser.newPage();
      await page.setContent(`<main>${markup(false)}</main>`);
      await page.focus('#retry');
      assert.equal(await page.evaluate(focusedElement), 'button#retry');

      await page.evaluate(redrawBusy, markup(true));
      await page.evaluate(nextFrame);

      const focused = await page.evaluate(focusedElement);
      assert.equal(focused, 'button#retry', `the busy button lost focus to ${focused}`);
    });
  }
);
