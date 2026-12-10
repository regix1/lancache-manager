import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import {
  closedUnionMembers,
  collectNodes,
  elementOpening,
  location,
  parseSource,
  repository,
  shippedTsx,
  tagNameOf
} from './source-contracts.mjs';
import { ancestorClasses, classesOf, escape } from './class-names.mjs';
import { builtStyles, withBrowser } from './transpile-module.mjs';

// A status dot at rest holds still. Every small circular mark the app draws (a `StatusDot`, a
// `.status-dot` span, the event bar's live dot, the header's connection dots, any other circle of
// at most 14 px) is rebuilt from the classes its own file gives it and the classes of
// the elements it sits in, inside a page that loads the built app's stylesheets; none may run an
// animation that repeats forever, on itself or on its ::before or ::after. The two Dashboard cards
// are left to their own check, and the Downloads page's Active view and empty Retro table keep
// their live dots as that page draws them. The header logo and its shadow are not dots. Runs only with PLAYWRIGHT_PATH set, after
// `npm run build`.

const LEFT_TO_THEIR_OWN_CHECK = new Set([
  'Web/src/components/features/dashboard/ServiceAnalyticsChart/ServiceAnalyticsChart.tsx',
  'Web/src/components/features/dashboard/RecentDownloadsPanel.tsx',
  'Web/src/components/features/downloads/ActiveDownloadsView.tsx',
  'Web/src/components/features/downloads/RetroView.tsx'
]);
// The header logo floats over a pulsing shadow on purpose; the logo and its shadow are not status
// dots, so an element carrying one of these classes is not checked.
const HEADER_LOGO_CLASSES = new Set([
  'header-float-bounce',
  'header-icon-shadow',
  'header-shadow-pulse'
]);
const STATUS_DOT_FILE = 'Web/src/components/common/StatusDot.tsx';
const BADGE_TYPES_FILE = 'Web/src/components/ui/Badge.types.ts';
const LARGEST_DOT_PX = 14;

/** The values `StatusDot` takes for `state` and `tone`, read from its props and `StatusLevel`. */
const statusDotValues = (files) => {
  const file = files.find(({ shown }) => shown === STATUS_DOT_FILE);
  if (!file) return [];
  const source = parseSource(file.shown, file.text);
  const propLiterals = (propName) => {
    const prop = collectNodes(
      source,
      (node) => ts.isPropertySignature(node) && node.name.getText(source) === propName
    )[0];
    if (!prop?.type) return [];
    return collectNodes(
      prop.type,
      (node) => ts.isLiteralTypeNode(node) && ts.isStringLiteral(node.literal)
    ).map((node) => node.literal.text);
  };
  const states = propLiterals('state');
  const excludedTones = new Set(propLiterals('tone'));
  const badgeSource = parseSource(
    BADGE_TYPES_FILE,
    readFileSync(path.join(repository, BADGE_TYPES_FILE), 'utf8')
  );
  const levels = closedUnionMembers(badgeSource, 'StatusLevel').filter(
    (level) => !excludedTones.has(level)
  );
  return [...states, ...levels];
};

/**
 * Every element of the shipped `.tsx` files that may draw a mark: each `StatusDot` once per value
 * its `state` or `tone` can take, and each plain element that has classes.
 */
const candidates = () => {
  const files = shippedTsx();
  const dotValues = statusDotValues(files);
  const found = [];
  for (const { shown, text } of files) {
    if (LEFT_TO_THEIR_OWN_CHECK.has(shown) || shown === STATUS_DOT_FILE) continue;
    const source = parseSource(shown, text);
    const elements = collectNodes(
      source,
      (node) => ts.isJsxElement(node) || ts.isJsxSelfClosingElement(node)
    );
    for (const element of elements) {
      const tag = tagNameOf(element);
      const own = classesOf(source, element);
      if (own.some((name) => HEADER_LOGO_CLASSES.has(name))) continue;
      const around = ancestorClasses(source, element);
      const at = location(source, elementOpening(element));
      if (tag === 'StatusDot') {
        const given = ['state', 'tone'].flatMap((name) => classesOf(source, element, name));
        const values = given.filter((value) => dotValues.includes(value));
        for (const value of values.length ? values : dotValues) {
          found.push({ at, classes: ['status-dot', value, ...own], around });
        }
      } else if (/^[a-z]/.test(tag) && own.length) {
        found.push({ at, classes: own, around });
      }
    }
  }
  return found;
};

const page = (css, members) => `<!doctype html>
<html data-theme="dark"><head><style>:where([data-member]) { display: inline-block; }</style>
<style>${css}</style></head><body>
${members
  .map(
    ({ classes, around }, index) =>
      `<div>${around.map((names) => `<div class="${escape(names.join(' '))}">`).join('')}<span data-member="${index}" class="${escape(classes.join(' '))}"></span>${'</div>'.repeat(around.length)}</div>`
  )
  .join('\n')}
</body></html>`;

/**
 * Runs in the page: for every circular mark no larger than `largest` px, its member index and
 * the names of the animations on it or its ::before or ::after that repeat forever.
 */
const loopingMarks = (largest) =>
  [...globalThis.document.querySelectorAll('[data-member]')].flatMap((element) => {
    const style = globalThis.getComputedStyle(element);
    const box = element.getBoundingClientRect();
    const circular = parseFloat(style.borderTopLeftRadius) >= Math.min(box.width, box.height) / 2;
    if (!circular || !box.width || box.width > largest || box.height > largest) return [];
    const looping = [null, '::before', '::after'].flatMap((pseudo) => {
      const part = globalThis.getComputedStyle(element, pseudo);
      const names = part.animationName.split(',').map((name) => name.trim());
      const counts = part.animationIterationCount.split(',').map((count) => count.trim());
      return names
        .map((name, index) => [name, counts[index % counts.length]])
        .filter(([name, count]) => name !== 'none' && count === 'infinite')
        .map(([name]) => (pseudo ? `${name} on ${pseudo}` : name));
    });
    return [{ member: Number(element.dataset.member), looping }];
  });

test(
  'no status dot outside the Dashboard cards runs an animation that repeats forever',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const members = candidates();
      const context = await browser.newContext({ reducedMotion: 'no-preference' });
      const tab = await context.newPage();
      await tab.setContent(page(builtStyles(), members));
      const marks = await tab.evaluate(loopingMarks, LARGEST_DOT_PX);
      await context.close();
      assert.ok(
        marks.length > 0,
        'no circular mark was found in the shipped components, so this check reads nothing'
      );
      const looping = marks
        .filter(({ looping }) => looping.length)
        .map(
          ({ member, looping }) =>
            `${members[member].at} (${members[member].classes.join(' ')}) runs ${looping.join(', ')}`
        );
      assert.deepEqual(
        [...new Set(looping)],
        [],
        `status dots that pulse forever:\n${[...new Set(looping)].join('\n')}`
      );
    })
);
