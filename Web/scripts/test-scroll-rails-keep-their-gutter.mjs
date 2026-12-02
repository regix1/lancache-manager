import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import {
  attributeOf,
  collectNodes,
  elementOpening,
  location,
  parseSource,
  shippedTsx
} from './source-contracts.mjs';
import { ancestorClasses, classesOf, escape } from './class-names.mjs';
import { builtStyles, withBrowser } from './transpile-module.mjs';

// No list row or text runs under a scroll rail. `CustomScrollbar` gives its content room beside
// the rail by itself with `paddingMode` `default` or `compact` and with `railPlacement` `outer`;
// with `paddingMode="none"` (class `csb--edge`) the stylesheets have to give it that room. Every
// such `CustomScrollbar` of the shipped components is rebuilt in a page that loads the built
// app's stylesheets, at 1440 and at 390 px: the elements around it in its own file with their
// classes, its frame with the classes `CustomScrollbar` draws plus its `className`, its viewport
// with `contentClassName`, a full-width row of text, and its rail. Each viewport must compute at
// least the 12 px list gutter of `split-view.css` as right padding, or keep the row's text at
// least 8 px clear of the rail's left edge; a viewport the stylesheets keep from scrolling at a
// width draws no rail there and is skipped at that width. A list-detail pane scroller
// (`split-view-detail-scroll`) holds a `.pane-body`, whose own padding keeps the pane's text clear
// of the rail while its Save bar runs to the edge, so its row is measured inside a `.pane-body`.
// The two Dashboard cards are left to their own check. Runs only with PLAYWRIGHT_PATH set, after
// `npm run build`.

const LEFT_TO_THEIR_OWN_CHECK = new Set([
  'Web/src/components/features/dashboard/ServiceAnalyticsChart/ChartLegend.tsx',
  'Web/src/components/features/dashboard/ServiceAnalyticsChart/ServiceAnalyticsChart.tsx',
  'Web/src/components/features/dashboard/RecentDownloadsPanel.tsx'
]);
const SCROLLBAR_FILE = 'Web/src/components/ui/CustomScrollbar.tsx';
const GUTTER_PX = 12;
const CLEAR_OF_RAIL_PX = 8;
const WIDTHS = [1440, 390];
// The classes `CustomScrollbar` always gives its frame and viewport, and its rail's classes
// (`CustomScrollbar.tsx`, the `csb`, `csb-viewport` and `csb-track--rail` elements).
const FRAME_CLASSES = 'csb relative isolate rounded-none';
const VIEWPORT_CLASSES = 'csb-viewport overflow-y-auto overflow-x-hidden rounded-[inherit]';
const RAIL_CLASSES =
  'absolute right-0 w-2 csb-track--rail top-0.5 bottom-0.5 rounded-xl opacity-100';
// A list-detail pane scroller and the pane body its text sits in (`split-view.css`).
const PANE_SCROLLER_CLASS = 'split-view-detail-scroll';
const PANE_BODY_CLASS = 'pane-body';
const ROW = '<div data-row>A row of text that reaches the end of its line</div>';

/** The text of a string attribute, `undefined` when it is absent or not a plain string. */
const literalOf = (source, element, name) => {
  const initializer = attributeOf(source, element, name)?.initializer;
  return initializer && ts.isStringLiteral(initializer) ? initializer.text : undefined;
};

/** The rail classes `CustomScrollbar` gives a scroller with `paddingMode="none"`. */
const edgeRailClasses = (files) => {
  const { shown, text } = files.find((file) => file.shown === SCROLLBAR_FILE);
  const source = parseSource(shown, text);
  const [edge] = collectNodes(
    source,
    (node) => ts.isStringLiteral(node) && node.text.split(/\s+/).includes('csb--edge')
  );
  assert.ok(edge, `${SCROLLBAR_FILE} names no csb--edge rail class`);
  return edge.text;
};

/** Every `CustomScrollbar` whose rail sits on the content's edge, with what rebuilds it. */
const edgeScrollers = () => {
  const files = shippedTsx();
  const rail = edgeRailClasses(files);
  return files
    .filter(({ shown }) => !LEFT_TO_THEIR_OWN_CHECK.has(shown) && shown !== SCROLLBAR_FILE)
    .flatMap(({ shown, text }) => {
      const source = parseSource(shown, text);
      return collectNodes(
        source,
        (node) =>
          (ts.isJsxOpeningElement(node) || ts.isJsxSelfClosingElement(node)) &&
          node.tagName.getText(source) === 'CustomScrollbar'
      )
        .map((node) => (ts.isJsxSelfClosingElement(node) ? node : node.parent))
        .filter(
          (element) =>
            literalOf(source, element, 'variant') !== 'float' &&
            literalOf(source, element, 'railPlacement') !== 'outer' &&
            literalOf(source, element, 'paddingMode') === 'none'
        )
        .map((element) => ({
          at: location(source, elementOpening(element)),
          around: ancestorClasses(source, element),
          frame: [FRAME_CLASSES, rail, ...classesOf(source, element)].join(' '),
          viewport: [VIEWPORT_CLASSES, ...classesOf(source, element, 'contentClassName')].join(' ')
        }));
    });
};

const page = (css, scrollers) => `<!doctype html>
<html data-theme="dark"><head><style>${css}</style></head><body>
${scrollers
  .map(
    ({ around, frame, viewport }, index) =>
      `<div>${around.map((names) => `<div class="${escape(names.join(' '))}">`).join('')}<div data-scroller="${index}" class="${escape(frame)}"><div class="${escape(viewport)}">${frame.split(' ').includes(PANE_SCROLLER_CLASS) ? `<div class="${PANE_BODY_CLASS}">${ROW}</div>` : ROW}</div><div data-rail class="${RAIL_CLASSES}"></div></div>${'</div>'.repeat(around.length)}</div>`
  )
  .join('\n')}
</body></html>`;

/** Runs in the page: each rebuilt scroller's viewport right padding and its row's room to the rail. */
const gutters = () =>
  [...globalThis.document.querySelectorAll('[data-scroller]')].map((frame) => {
    const viewport = frame.firstElementChild;
    const row = viewport.querySelector('[data-row]').getBoundingClientRect();
    const rail = frame.querySelector('[data-rail]').getBoundingClientRect();
    const overflow = globalThis.getComputedStyle(viewport).overflowY;
    return {
      index: Number(frame.dataset.scroller),
      // A viewport that cannot scroll at this width never shows its rail.
      scrolls: overflow === 'auto' || overflow === 'scroll',
      padding: parseFloat(globalThis.getComputedStyle(viewport).paddingRight),
      room: rail.left - row.right
    };
  });

test(
  'every scroller with its rail on the edge has a 12 px gutter at 1440 and 390 px',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const scrollers = edgeScrollers();
      assert.ok(
        scrollers.length > 0,
        'no CustomScrollbar with paddingMode="none" was found, so this check reads nothing'
      );
      const css = builtStyles();
      const bare = [];
      for (const width of WIDTHS) {
        const context = await browser.newContext({ viewport: { width, height: 900 } });
        const tab = await context.newPage();
        await tab.setContent(page(css, scrollers));
        const measured = await tab.evaluate(gutters);
        await context.close();
        for (const { index, scrolls, padding, room } of measured) {
          if (scrolls && padding < GUTTER_PX && room < CLEAR_OF_RAIL_PX) {
            bare.push(
              `${scrollers[index].at} at ${width} px: viewport padding ${padding} px, row ends ${Math.round(room)} px from the rail`
            );
          }
        }
      }
      assert.deepEqual(
        bare,
        [],
        `scrollers whose rows run to within ${CLEAR_OF_RAIL_PX} px of the rail:\n${bare.join('\n')}`
      );
    })
);
