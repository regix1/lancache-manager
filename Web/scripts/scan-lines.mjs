#!/usr/bin/env node
/**
 * scan-lines.mjs
 *
 * Lists every line the source can draw between parts of the interface: each non-zero one-sided
 * `border-top|right|bottom|left` declaration in the CSS under `src` (with its rule's selector) and
 * each rule that paints a box 1 px high or wide, and each Tailwind one-sided border or `divide-x|y`
 * class, `divided-list`, `<hr` and painted `h-px` or `w-px` box in the TSX under `src`. A line
 * belongs only on a primary part (a pane's header, its Save bar, the list/detail split, the pinned
 * settings rows, the app header, nav and footer, a dialog's header and footer, a table header);
 * `ALLOWED_LINES` names those. The scan exits 1 when it finds a line that no entry allows.
 *
 * The browser scan `test-pane-lines.mjs` is the authority on what is drawn, since a later or more
 * specific rule can cancel a border this scan reports; this scan is the file:line index.
 *
 * Usage:
 *   node scripts/scan-lines.mjs [file or folder ...]   (default: all of src)
 */

import { readFileSync } from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { cssFiles, normalizePath, repository, sourceFiles } from './source-contracts.mjs';

const SRC_DIR = path.join(repository, 'Web', 'src');

/**
 * The lines that stay. `key` is what this scan matches: a CSS rule as `{ file, selector }`, or a TSX
 * class as `{ file, component, token }` (the file under `src`, the component the class sits in and
 * the class itself), so an entry follows its line when the file around it moves, and a different
 * class in the same component is still refused. `selector` is what the browser scan matches with
 * `element.closest()` and `side` the border side it draws; a fill line draws no border, so its
 * entry has neither. `reason` says why the line stays.
 */
export const ALLOWED_LINES = [
  {
    key: { file: 'styles/features/split-view.css', selector: '.split-view-detail' },
    selector: '.split-view-detail',
    side: 'left',
    reason: 'the list/detail split from 1024 px up'
  },
  {
    key: { file: 'styles/features/split-view.css', selector: '.list-rows--settings' },
    selector: '.list-rows--settings',
    side: 'bottom',
    reason: 'the pinned settings rows above the list'
  },
  {
    key: { file: 'styles/features/split-view.css', selector: '.pane-head' },
    selector: '.pane-head',
    side: 'bottom',
    reason: "the pane header (canceled when the header is the pane's only part)"
  },
  {
    key: { file: 'styles/features/split-view.css', selector: '.save-bar' },
    selector: '.save-bar',
    side: 'top',
    reason: 'the Save bar'
  },
  {
    key: { file: 'styles/components/modals.css', selector: '.confirmation-modal__actions' },
    selector: '.confirmation-modal__actions',
    side: 'top',
    reason: 'the footer every confirm dialog draws'
  },
  {
    key: {
      file: 'components/ui/ActionMenu.tsx',
      component: 'ActionMenuDivider',
      token: 'border-t'
    },
    selector: '.border-t.border-themed-primary.my-1',
    side: 'top',
    reason: 'splits the groups of an Actions menu'
  },
  {
    key: {
      file: 'components/ui/ClientIpDisplay.tsx',
      component: 'ClientIpDisplay',
      token: 'border-b'
    },
    selector: '.cursor-help.border-b.border-dashed',
    side: 'bottom',
    reason: 'a dashed underline that marks a value with a tooltip, not a divider'
  },
  {
    key: {
      file: 'components/features/dashboard/TopClientsTable.tsx',
      component: 'TopClientRow',
      token: 'border-b'
    },
    selector: '.cursor-help.border-b.border-dashed',
    side: 'bottom',
    reason: 'a dashed underline that marks a value with a tooltip, not a divider'
  },
  ...['SessionCard', 'PersistentContainerCard', 'PrefillSessionsSection'].map((component) => ({
    key: {
      file: 'components/features/management/sections/PrefillSessionsSection.tsx',
      component,
      token: 'divided-list'
    },
    selector: '.prefill-sessions-section .divided-list',
    side: 'top',
    reason: "the Prefill Sessions page's main lists keep their row lines"
  })),
  {
    key: { file: 'styles/utilities/patterns.css', selector: '.divided-list > * + *' },
    selector: '.prefill-sessions-section .divided-list',
    side: 'top',
    reason: 'the utility the kept Prefill Sessions lists draw with'
  },
  {
    key: { file: 'components/layout/Header.tsx', component: 'Header', token: 'border-b' },
    selector: 'header.border-b',
    side: 'bottom',
    reason: 'the app header'
  },
  {
    key: { file: 'components/layout/Navigation.tsx', component: 'Navigation', token: 'border-b' },
    selector: 'nav.border-b',
    side: 'bottom',
    reason: 'the app nav'
  },
  {
    key: { file: 'components/layout/Navigation.tsx', component: 'Navigation', token: 'border-t' },
    selector: '.bg-themed-nav-mobile.border-t',
    side: 'top',
    reason: 'the top of the app nav menu on a phone'
  },
  {
    key: { file: 'components/layout/Footer.tsx', component: 'Footer', token: 'border-t' },
    selector: 'footer.border-t',
    side: 'top',
    reason: 'the app footer'
  },
  {
    key: {
      file: 'components/features/memory/MemoryDiagnostics.tsx',
      component: 'MemoryDiagnostics',
      token: 'border-b-2'
    },
    selector: 'h1.border-b-2',
    side: 'bottom',
    reason: 'the Memory Diagnostics page header'
  },
  {
    key: { file: 'components/ui/Modal.tsx', component: 'Modal', token: 'border-b' },
    selector: '.modal-header',
    side: 'bottom',
    reason: 'a dialog header'
  },
  {
    key: { file: 'components/modals/SetupGate.tsx', component: 'SetupGate', token: 'border-b' },
    selector: '.px-5.py-4.border-b.border-themed-secondary',
    side: 'bottom',
    reason: 'the setup dialog header'
  },
  {
    key: {
      file: 'components/features/events/EventModal.tsx',
      component: 'EventModal',
      token: 'border-t'
    },
    selector: '.event-modal-actions',
    side: 'top',
    reason: 'the event dialog footer'
  },
  {
    key: {
      file: 'components/features/management/schedules/SchedulesSection.css',
      selector: '.scheduled-prefill-config-modal__actions'
    },
    selector: '.scheduled-prefill-config-modal__actions',
    side: 'top',
    reason: 'the scheduled prefill dialog footer'
  },
  {
    key: { file: 'styles/components/drawer.css', selector: '.custom-drawer-header' },
    selector: '.custom-drawer-header',
    side: 'bottom',
    reason: 'a drawer header'
  },
  {
    key: { file: 'styles/components/forms.css', selector: '.setup-actions--split' },
    selector: '.setup-actions--split',
    side: 'top',
    reason: 'the setup dialog footer'
  },
  {
    key: {
      file: 'styles/features/theme-editor-modal.css',
      selector: '.theme-editor-modal__actions'
    },
    selector: '.theme-editor-modal__actions',
    side: 'top',
    reason: 'the theme editor dialog footer'
  },
  {
    key: {
      file: 'components/common/CondensedNotificationStrip.css',
      selector: '.condensed-strip-panel'
    },
    selector: '.condensed-strip-panel',
    side: 'bottom',
    reason: 'the notification popover header'
  },
  {
    key: {
      file: 'components/features/prefill/GameSelectionModal.css',
      selector: '.game-selection-modal__pane-header'
    },
    selector: '.game-selection-modal__pane-header',
    side: 'bottom',
    reason: 'the game picker pane header'
  },
  {
    key: { file: 'styles/components/dropdowns.css', selector: '.github-dropdown-header' },
    selector: '.github-dropdown-header',
    side: 'bottom',
    reason: 'the GitHub projects popover header'
  },
  {
    key: { file: 'styles/components/data-table.css', selector: '.data-table-header' },
    selector: '.data-table-header',
    side: 'bottom',
    reason: 'a table header row'
  },
  {
    key: {
      file: 'styles/features/dashboard.css',
      selector: '.top-clients-table th, .analytics-list-header'
    },
    selector: '.top-clients-table th, .analytics-list-header',
    side: 'bottom',
    reason: 'a table header row: Top Clients and the Service Analytics list'
  },
  {
    key: {
      file: 'components/features/dashboard/RecentDownloadsPanel.tsx',
      component: 'RecentDownloadsPanel',
      token: 'divided-list'
    },
    selector: '.rdl-list.divided-list',
    side: 'top',
    reason: 'the Dashboard Downloads list keeps a hairline between rows'
  },
  {
    key: {
      file: 'components/features/dashboard/ServiceAnalyticsChart/ChartLegend.tsx',
      component: 'ChartLegend',
      token: 'divided-list'
    },
    selector: '.legend-list.divided-list',
    side: 'top',
    reason: 'the Service Analytics list keeps a hairline between rows'
  },
  {
    key: {
      file: 'components/features/dashboard/ServiceAnalyticsChart/ServiceAnalyticsChart.tsx',
      component: 'ServiceAnalyticsChart',
      token: 'divided-list'
    },
    selector: '.legend-list.divided-list',
    side: 'top',
    reason: 'the loading rows of the Service Analytics list draw the hairline of its loaded rows'
  },
  {
    key: { file: 'styles/features/downloads.css', selector: '.downloads-settings-panel-content' },
    selector: '.downloads-settings-panel-content',
    side: 'top',
    reason: "the top of the Downloads page's Settings panel, as the page has always drawn it"
  },
  {
    key: { file: 'styles/features/downloads.css', selector: '.retro-header-row' },
    selector: '.retro-header-row',
    side: 'bottom',
    reason: 'the Downloads table header row'
  },
  {
    key: { file: 'styles/features/events.css', selector: '.calendar-weekdays' },
    selector: '.calendar-weekdays',
    side: 'bottom',
    reason: "the calendar's weekday header (a calendar grid is a table)"
  },
  {
    key: { file: 'styles/features/events.css', selector: '.calendar-week + .calendar-week' },
    selector: '.calendar-week + .calendar-week',
    side: 'top',
    reason: "the calendar's week rows (a calendar grid is a table)"
  },
  {
    key: { file: 'styles/features/events.css', selector: '.calendar-cell + .calendar-cell' },
    selector: '.calendar-cell + .calendar-cell',
    side: 'left',
    reason: "the calendar's day columns (a calendar grid is a table)"
  },
  {
    key: { file: 'components/common/UnifiedNotificationItem.css', selector: '.notification-card' },
    selector: '.notification-card',
    side: 'left',
    reason: "a status stripe in the notification's status color, not a divider"
  },
  {
    key: {
      file: 'components/features/management/status-check/StatusCheckSection.css',
      selector: '.status-check-content-edge'
    },
    selector: '.status-check-content-edge',
    side: 'left',
    reason: 'a status stripe, not a divider'
  },
  {
    key: { file: 'styles/features/events.css', selector: '.event-span--start' },
    selector: '.event-span--start',
    side: 'left',
    reason: "the start edge of an event's bar, not a divider"
  },
  {
    key: { file: 'styles/features/events.css', selector: '.event-span--end' },
    selector: '.event-span--end',
    side: 'right',
    reason: "the end edge of an event's bar, not a divider"
  },
  {
    key: { file: 'styles/features/events.css', selector: '.event-frame-tooltip-title' },
    selector: '.event-frame-tooltip-title',
    side: 'bottom',
    reason: "a tooltip's title"
  },
  {
    key: {
      file: 'components/modals/auth/AuthenticationModal.tsx',
      component: 'AuthenticationModal',
      token: 'h-px'
    },
    reason: 'the "or" rule beside a sign-in choice'
  },
  {
    key: { file: 'styles/components/data-table.css', selector: '.data-table-resize-line' },
    reason: 'column resize grip in a table header, a drag control'
  },
  {
    key: { file: 'styles/features/downloads.css', selector: '.retro-resize-handle-line' },
    reason: 'column resize grip in a table header, a drag control'
  }
];

const SIDES = { t: 'top', r: 'right', b: 'bottom', l: 'left', x: 'left+right', y: 'top+bottom' };

/** One line the scan found. */
const found = (file, line, selector, side, text) => ({ file, line, selector, side, text });

const ONE_SIDED = /^border-(top|right|bottom|left)(?:-width)?$/;
const NO_LINE = /^(?:0(?:\.0+)?[a-z%]*|none|hidden)(?:\s|$)|transparent/;
const FILL_SIZE = /^(?:height|width)$/;
const BACKGROUND = /^background(?:-color|-image)?$/;
// Exact values only: a gradient that fades through `transparent` still paints.
const NO_PAINT = /^(?:none|transparent)$/;

/**
 * The one-sided borders of one CSS file, and the rules that paint a box 1 px high or wide (a line
 * drawn as a fill, reported at its size declaration). Reads the text character by character, so a
 * selector, a comment or a value that spans lines still reports the declaration's own first line
 * and the selector of the rule that holds it.
 */
export const cssLines = (source, shown) => {
  // Comments become spaces: their braces and semicolons never count, and line numbers hold.
  const text = source.replace(/\/\*[\s\S]*?\*\//g, (comment) => comment.replace(/[^\n]/g, ' '));
  const lines = [];
  // The open blocks, innermost last: each one's selector or at-rule, the 1 px size it sets and
  // whether it paints a background.
  const blocks = [];
  let part = '';
  let partLine = 1;
  let line = 1;
  for (const char of text) {
    if (char === '{' || char === ';' || char === '}') {
      const content = part.trim();
      if (char === '{') {
        blocks.push({ selector: content.replace(/\s+/g, ' '), size: null, painted: false });
      } else if (content) {
        const colon = content.indexOf(':');
        const property = content.slice(0, colon).trim();
        const value = content.slice(colon + 1).trim();
        const rule = blocks.findLast(({ selector }) => !selector.startsWith('@'))?.selector;
        if (colon > 0 && ONE_SIDED.test(property) && !NO_LINE.test(value)) {
          const side = ONE_SIDED.exec(property)[1];
          lines.push(found(shown, partLine, rule, side, `${property}: ${value}`));
        } else if (FILL_SIZE.test(property) && value === '1px') {
          blocks.at(-1).size = found(shown, partLine, rule, 'fill', `${property}: ${value}`);
        } else if (BACKGROUND.test(property) && !NO_PAINT.test(value)) {
          blocks.at(-1).painted = true;
        }
      }
      if (char === '}') {
        const block = blocks.pop();
        if (block.size && block.painted) lines.push(block.size);
      }
      part = '';
    } else {
      if (!part.trim() && char.trim()) partLine = line;
      part += char;
    }
    if (char === '\n') line += 1;
  }
  return lines;
};

const TSX_LINE =
  /(?<![\w-])(?:[\w-]+:)*(border-([tblrxy])|divide-([xy]))(?:-(\d+|\[[^\]]+\]))?(?![\w-])|(?<![\w-])divided-list(?![\w-])|<hr\b/g;
const TSX_FILL = /(?<![\w-])[hw]-px(?![\w-])/;
const PAINTED = /(?<![\w-])bg-/;
const COMPONENT = /^(?:export\s+)?(?:const|function)\s+([A-Z]\w*)/;

/**
 * The lines one TSX file draws, each with the component it sits in (the nearest top-level
 * `const` or `function` with a capitalized name above it) as its selector. A line whose classes
 * paint a box 1 px high or wide (`h-px` or `w-px` beside a `bg-` class) is a line drawn as a fill.
 */
export const tsxLines = (text, shown) => {
  const lines = [];
  let component = '';
  text.split('\n').forEach((content, index) => {
    component = COMPONENT.exec(content)?.[1] ?? component;
    const code = content.trimStart();
    if (code.startsWith('//') || code.startsWith('*') || code.startsWith('import')) return;
    for (const match of content.matchAll(TSX_LINE)) {
      const [token, , borderSide, divideSide, width] = match;
      if (width === '0') continue;
      const side = SIDES[borderSide ?? divideSide] ?? 'top';
      lines.push(found(shown, index + 1, component, side, token.trim()));
    }
    const fill = TSX_FILL.exec(content);
    if (fill && PAINTED.test(content)) {
      lines.push(found(shown, index + 1, component, 'fill', fill[0]));
    }
  });
  return lines;
};

/** The entry whose key names `line`'s file and its CSS rule, or its component and class. */
export const allowedBy = (line) =>
  ALLOWED_LINES.find(
    ({ key }) =>
      key.file === line.file &&
      (key.token
        ? key.component === line.selector && key.token === line.text
        : key.selector === line.selector)
  );

/**
 * Runs in the page. Every line inside the first visible element matching `region` that no allowed
 * entry covers: the element's path, the side, and the nearest pane, section and row around it. A
 * side that draws (width above 0, a color that is not transparent) on an element with 1 to 3 such
 * sides is a line; a frame draws 4, and so do two stacked boxes that share one frame.
 */
export const refusedLines = ({ allowed, region }) => {
  const document = globalThis.document;
  const card = [...document.querySelectorAll(region)].find(
    (element) => element.getClientRects().length > 0
  );
  if (!card) return null;
  const name = (element) =>
    element.tagName.toLowerCase() +
    [...element.classList]
      .slice(0, 3)
      .map((value) => `.${value}`)
      .join('');
  const near = (element) => {
    const places = [];
    const section = element.closest('.user-settings-group')?.querySelector('.pane-section__title');
    const row = element.closest('.list-row, .clients-exclusion-row, .users-facts');
    if (row) places.push(name(row));
    if (section) places.push(`section "${section.textContent.trim()}"`);
    const pane = element.closest('.split-view-detail, .split-view-list');
    if (pane) places.push(name(pane));
    return places.join(' < ');
  };
  const drawnSides = (element) => {
    const style = globalThis.getComputedStyle(element);
    return ['top', 'right', 'bottom', 'left'].filter((side) => {
      const width = parseFloat(style.getPropertyValue(`border-${side}-width`));
      const color = style.getPropertyValue(`border-${side}-color`);
      const alpha = /rgba\([^)]*,\s*([\d.]+)\)/.exec(color);
      return (
        width > 0 &&
        !['none', 'hidden'].includes(style.getPropertyValue(`border-${side}-style`)) &&
        color !== 'transparent' &&
        !(alpha && parseFloat(alpha[1]) === 0)
      );
    });
  };
  // A box open at the bottom right on top of a box open at the top, edge to edge, is one frame
  // (the Management nav on a phone draws its frame that way).
  const oneFrame = (upper, lower) => {
    if (!upper || !lower) return false;
    const top = upper.getBoundingClientRect();
    const bottom = lower.getBoundingClientRect();
    return (
      drawnSides(upper).join() === 'top,right,left' &&
      drawnSides(lower).join() === 'right,bottom,left' &&
      Math.abs(top.bottom - bottom.top) <= 1 &&
      Math.abs(top.left - bottom.left) <= 1 &&
      Math.abs(top.right - bottom.right) <= 1
    );
  };
  const lines = [];
  for (const element of [card, ...card.querySelectorAll('*')]) {
    if (element.getClientRects().length === 0) continue;
    const style = globalThis.getComputedStyle(element);
    if (style.visibility !== 'visible') continue;
    const box = element.getBoundingClientRect();
    const across = (first, second) =>
      parseFloat(style.getPropertyValue(`border-${first}-width`)) +
      parseFloat(style.getPropertyValue(`border-${second}-width`));
    // A tooltip arrow is all border: its box holds no content between the borders.
    if (box.width <= across('left', 'right') && box.height <= across('top', 'bottom')) continue;
    const sides = drawnSides(element);
    if (sides.length === 0 || sides.length === 4) continue;
    if (
      oneFrame(element, element.nextElementSibling) ||
      oneFrame(element.previousElementSibling, element)
    ) {
      continue;
    }
    for (const side of sides) {
      if (allowed.some((entry) => entry.side === side && element.closest(entry.selector))) continue;
      const path = [];
      for (
        let node = element;
        node && node !== card && path.length < 3;
        node = node.parentElement
      ) {
        path.unshift(name(node));
      }
      lines.push({ path: path.join(' > '), side, near: near(element) });
    }
  }
  return lines;
};

/** Every line under `targets` (files or folders; all of `src` when empty). */
const scanLines = (targets) => {
  const roots = targets.length ? targets.map((target) => path.resolve(target)) : [SRC_DIR];
  const shown = (file) =>
    normalizePath(file.startsWith(SRC_DIR) ? path.relative(SRC_DIR, file) : file);
  const lines = [];
  for (const root of roots) {
    for (const file of cssFiles(root)) {
      lines.push(...cssLines(readFileSync(file, 'utf8'), shown(file)));
    }
  }
  const inRoots = (file) => roots.some((root) => file === root || file.startsWith(root + path.sep));
  for (const { file, text } of sourceFiles()) {
    if (file.endsWith('.tsx') && file.startsWith(SRC_DIR) && inRoots(file)) {
      lines.push(...tsxLines(text, shown(file)));
    }
  }
  return lines;
};

if (import.meta.url === pathToFileURL(process.argv[1]).href) {
  const lines = scanLines(process.argv.slice(2));
  const refused = [];
  for (const line of lines) {
    const entry = allowedBy(line);
    console.log(
      `  ${line.file}:${line.line}  ${line.selector}  [${line.side}]  ${line.text}` +
        (entry ? `  (allowed: ${entry.reason})` : '')
    );
    if (!entry) refused.push(line);
  }
  if (refused.length) {
    console.error(
      `\nLINE SCAN: ${refused.length} of ${lines.length} line(s) sit below the primary level. ` +
        'Separate groups and rows with space or a recessed well (visual rule 31).\n'
    );
    process.exit(1);
  }
  console.log(`Line scan: PASS (${lines.length} line(s), all on ALLOWED_LINES)`);
}
